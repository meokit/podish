#!/usr/bin/env python3
"""Real Chromium OPFS adapter smoke, no guest/Wasm required; fresh browser profile."""
import argparse
import functools
import http.server
import pathlib
import shutil
import tempfile
import threading

from playwright.sync_api import sync_playwright


class Handler(http.server.SimpleHTTPRequestHandler):
    def log_message(self, *_args):
        pass

    def end_headers(self):
        self.send_header("Cross-Origin-Opener-Policy", "same-origin")
        self.send_header("Cross-Origin-Embedder-Policy", "require-corp")
        super().end_headers()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--channel", default="chrome")
    args = parser.parse_args()
    module = pathlib.Path(__file__).resolve().parents[2] / "Podish.Browser/frontend/public/podish-data-volume.mjs"
    with tempfile.TemporaryDirectory(prefix="podish-opfs-smoke-") as directory:
        root = pathlib.Path(directory)
        shutil.copyfile(module, root / "podish-data-volume.mjs")
        shutil.copyfile(module.with_name("podish-opfs-payload-worker.mjs"), root / "podish-opfs-payload-worker.mjs")
        shutil.copyfile(module.with_name("interrupt-controller.mjs"), root / "interrupt-controller.mjs")
        (root / "index.html").write_text("<!doctype html>", encoding="utf8")
        (root / "test-worker.mjs").write_text("""
import {openDataVolume, closeDataVolume, dataVolumeImports, sqliteIo} from './podish-data-volume.mjs';
const heap = new Uint8Array(32);
const io = dataVolumeImports(() => heap);
let token;
onmessage = async ({data}) => {
    try {
        if (data === 'open') token = await openDataVolume('smoke');
        if (data === 'write') {
            heap.set([1, 2, 3, 4, 5], 4);
            if (io.payloadOpen(token, '42', 4) !== 0) throw Error('open failed');
            if (io.payloadWrite(token, '42', 8190, 4, 5) !== 5) throw Error('write failed');
            if (io.payloadFlush(token, '42') !== 0) throw Error('flush failed');
            const path = `/podish-opfs/${token}/metadata.sqlite3`;
            if (sqliteIo.write(path, 0, heap.subarray(4, 9)) !== 5 || sqliteIo.flush(path) !== 0)
                throw Error('metadata write failed');
            for (let i=100; i<160; i++) {
                if (io.payloadOpen(token, String(i), 4) !== 0) throw Error('LRU open failed');
                if (io.payloadWrite(token, String(i), 0, 4, 5) !== 5) throw Error('LRU write failed');
            }
        }
        if (data === 'read') {
            heap.fill(9);
            if (io.payloadLength(token, '42') !== 8195) throw Error('incorrect length');
            if (io.payloadRead(token, '42', 8188, 3, 7) !== 7) throw Error('read failed');
            if (heap.slice(3,10).join(',') !== '0,0,1,2,3,4,5') throw Error('wrong bytes');
            const path = `/podish-opfs/${token}/metadata.sqlite3`;
            if (sqliteIo.read(path, 0, heap.subarray(4,9)) !== 5 || heap.slice(4,9).join(',') !== '1,2,3,4,5')
                throw Error('metadata not durable');
            if (io.payloadRead(token, '100', 0, 4, 5) !== 5 || heap.slice(4,9).join(',') !== '1,2,3,4,5')
                throw Error('evicted handle bytes lost');
        }
        if (data === 'close') closeDataVolume(token);
        postMessage({ok:true});
    } catch (error) { postMessage({ok:false, error:String(error)}); }
};
""", encoding="utf8")
        server = http.server.ThreadingHTTPServer(("127.0.0.1", 0),
                functools.partial(Handler, directory=directory))
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            with sync_playwright() as p:
                browser = p.chromium.launch(channel=args.channel, headless=True)
                page = browser.new_page()
                page.goto(f"http://127.0.0.1:{server.server_port}/")
                result = page.evaluate("""async () => {
                    const worker = () => new Worker('/test-worker.mjs', {type:'module'});
                    const cmd = (worker, data) => new Promise((resolve,reject) => {
                        worker.onmessage = ({data}) => resolve(data);
                        worker.onerror = reject;
                        worker.postMessage(data);
                    });
                    const require = (result) => { if(!result.ok) throw Error(result.error); };
                    const a = worker();
                    require(await cmd(a,'open'));
                    require(await cmd(a,'write'));
                    const b = worker();
                    const denied = await cmd(b, 'open');
                    if (denied.ok) throw Error('OPFS allowed concurrent writer');
                    // Terminate without close to model a lost runtime worker after fsync.
                    a.terminate();
                    let result;
                    for (let i=0; i<30; ++i) {
                        result = await cmd(b,'open');
                        if (result.ok) break;
                        await new Promise(r => setTimeout(r, 50));
                    }
                    require(result);
                    require(await cmd(b,'read'));
                    require(await cmd(b,'close'));
                    b.terminate();
                    return 'PASS: exclusive OPFS lease, cross-worker durable offset I/O';
                }""")
                print(result)
                browser.close()
        finally:
            server.shutdown()
            server.server_close()
            thread.join()


if __name__ == "__main__":
    main()
