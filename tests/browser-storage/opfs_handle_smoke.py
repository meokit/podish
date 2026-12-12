#!/usr/bin/env python3
"""Real browser smoke for OPFS I/O into shared Wasm memory."""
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
    parser.add_argument("--engine", choices=("chromium", "webkit"), default="chromium")
    args = parser.parse_args()
    module = pathlib.Path(__file__).resolve().parents[2] / "Podish.Browser/frontend/public/podish-data-volume.mjs"
    with tempfile.TemporaryDirectory(prefix="podish-opfs-smoke-") as directory:
        root = pathlib.Path(directory)
        shutil.copyfile(module, root / "podish-data-volume.mjs")
        shutil.copyfile(module.with_name("podish-opfs-payload-worker.mjs"), root / "podish-opfs-payload-worker.mjs")
        shutil.copyfile(module.with_name("podish-opfs-payload-protocol.mjs"), root / "podish-opfs-payload-protocol.mjs")
        shutil.copyfile(module.with_name("interrupt-controller.mjs"), root / "interrupt-controller.mjs")
        (root / "index.html").write_text("<!doctype html>", encoding="utf8")
        (root / "test-worker.mjs").write_text("""
import {openDataVolume, closeDataVolume, dataVolumeImports, sqliteIo} from './podish-data-volume.mjs';
import {PAYLOAD_COMPLETION_BYTES, PayloadState} from './podish-opfs-payload-protocol.mjs';
const memory = new WebAssembly.Memory({initial: 2, maximum: 24, shared: true});
const largeOffset = memory.buffer.byteLength + 16;
const largeLength = 1024 * 1024 + 19;
const io = dataVolumeImports(() => new Uint8Array(memory.buffer));
const WorkerType = Worker;
let rejectNextRead = false;
let timeoutState = null;
let completionState;
globalThis.Worker = class extends WorkerType {
    postMessage(message) {
        if (message.op === 'init') {
            if (message.mailbox.byteLength !== PAYLOAD_COMPLETION_BYTES)
                throw Error('Payload capacity was reserved in the mailbox');
            completionState = new Int32Array(message.mailbox, 0, 1);
        }
        if (message.op === 'read' || message.op === 'write') {
            if (message.backing !== memory.buffer || !Number.isSafeInteger(message.byteOffset))
                throw Error('Guest bytes were not passed by shared Wasm descriptor');
            if (rejectNextRead && message.op === 'read') {
                rejectNextRead = false;
                message = {...message, byteOffset: message.backing.byteLength};
            }
            if (timeoutState !== null) {
                Atomics.store(completionState, 0, timeoutState);
                return;
            }
        }
        super.postMessage(message);
    }
};
const payloadByte = i => (i * 29 + (i >>> 9)) & 255;
let token;
onmessage = async ({data}) => {
    try {
        const heap = new Uint8Array(memory.buffer);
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
            memory.grow(18);
            const large = new Uint8Array(memory.buffer, largeOffset, largeLength);
            for (let i = 0; i < large.length; i++) large[i] = payloadByte(i);
            if (io.payloadOpen(token, '160', 4) !== 0) throw Error('large open failed');
            if (io.payloadWrite(token, '160', 0, largeOffset, largeLength) !== largeLength)
                throw Error('large write failed');
            if (io.payloadFlush(token, '160') !== 0) throw Error('large flush failed');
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
            rejectNextRead = true;
            if (io.payloadRead(token, '42', 8190, 20, 5) !== -5 || !heap.subarray(20, 25).every(byte => byte === 9))
                throw Error('malformed worker-side span was accepted');
            if (io.payloadRead(token, '42', 8190, heap.length - 1, 2) !== -5)
                throw Error('out-of-bounds Wasm span was accepted');
            memory.grow(18);
            const large = new Uint8Array(memory.buffer, largeOffset, largeLength);
            if (io.payloadRead(token, '160', 0, largeOffset, largeLength) !== largeLength ||
                !large.every((byte, i) => byte === payloadByte(i))) throw Error('large direct read mismatch');
            const eof = new Uint8Array(memory.buffer, 20, 5);
            eof.fill(9);
            if (io.payloadRead(token, '160', largeLength - 2, 20, eof.length) !== 2 ||
                eof[0] !== payloadByte(largeLength - 2) || eof[1] !== payloadByte(largeLength - 1) ||
                !eof.subarray(2).every(byte => byte === 9)) throw Error('short read modified untaken bytes');
        }
        if (data === 'close') closeDataVolume(token);
        if (data === 'timeout-before-claim' || data === 'timeout-after-claim') {
            timeoutState = data === 'timeout-before-claim' ? PayloadState.Pending : PayloadState.Active;
            const now = performance.now.bind(performance);
            let reads = 0;
            Object.defineProperty(performance, 'now', {configurable: true, value: () => now() + (++reads > 1 ? 31000 : 0)});
            try {
                if (io.payloadRead(token, '42', 8190, 4, 5) !== -5 ||
                    Atomics.load(completionState, 0) !== PayloadState.Cancelled)
                    throw Error('Unclaimed payload was not safely withdrawn');
            } finally { delete performance.now; }
        }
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
                engine = getattr(p, args.engine)
                options = {"channel": args.channel} if args.engine == "chromium" else {}
                browser = engine.launch(headless=True, **options)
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
                    const c = worker();
                    require(await cmd(c, 'open'));
                    require(await cmd(c, 'timeout-before-claim'));
                    c.terminate();
                    const d = worker();
                    for (let i=0; i<30; ++i) {
                        result = await cmd(d,'open');
                        if (result.ok) break;
                        await new Promise(r => setTimeout(r, 50));
                    }
                    require(result);
                    try {
                        const fatal = await cmd(d, 'timeout-after-claim');
                        if (fatal.type !== 'worker-fatal' || !fatal.error.includes('active Wasm buffer'))
                            throw Error('A claimed buffer escaped a timed-out import');
                    } finally { d.terminate(); }
                    return 'PASS: OPFS lease, direct Wasm I/O across growth, and safe timeout handling';
                }""")
                print(result)
                browser.close()
        finally:
            server.shutdown()
            server.server_close()
            thread.join()


if __name__ == "__main__":
    main()
