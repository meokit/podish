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
    parser.add_argument("--wwwroot", type=pathlib.Path, help="Directory with built podish-silk-db.mjs and .wasm")
    args = parser.parse_args()
    module = pathlib.Path(__file__).resolve().parents[2] / "Podish.Browser/frontend/public/podish-data-volume.mjs"
    with tempfile.TemporaryDirectory(prefix="podish-opfs-smoke-") as directory:
        root = pathlib.Path(directory)
        shutil.copyfile(module, root / "podish-data-volume.mjs")
        shutil.copyfile(module.with_name("podish-opfs-payload-worker.mjs"), root / "podish-opfs-payload-worker.mjs")
        shutil.copyfile(module.with_name("podish-opfs-payload-protocol.mjs"), root / "podish-opfs-payload-protocol.mjs")
        shutil.copyfile(module.with_name("interrupt-controller.mjs"), root / "interrupt-controller.mjs")
        for name in ("podish-silk-worker.mjs", "podish-silk-protocol.mjs"):
            shutil.copyfile(module.with_name(name), root / name)
        # Instrument only the served test copy. Let SQLite append one full
        # frame, persist half the next page, then terminate inside xWrite.
        # A Wasm trap unwinds the call without SQLite rollback or close.
        with (root / "podish-silk-worker.mjs").open("a", encoding="utf8") as worker:
            worker.write("""
const dispatch = self.onmessage;
self.onmessage = event => {
    const gate = event.data.walGate;
    if (gate) {
        const io = globalThis.podishSqliteIo;
        const write = io.write;
        let cut;
        io.write = (path, offset, bytes) => {
            if (!path.endsWith('-wal')) return write(path, offset, bytes);
            if (!cut) {
                const header = new Uint8Array(32);
                if (io.read(path, 0, header) !== header.length) throw Error('missing WAL header');
                const page = new DataView(header.buffer).getUint32(8, false);
                const frame = 24 + page;
                if (!page || offset < 32 || (offset - 32) % frame) throw Error('invalid WAL frame start');
                cut = offset + frame + 24 + page / 2;
            }
            if (offset + bytes.length <= cut) return write(path, offset, bytes);
            const prefix = cut - offset;
            if (prefix <= 0 || write(path, offset, bytes.subarray(0, prefix)) !== prefix ||
                io.flush(path) || io.size(path) !== cut) throw Error('failed to persist partial WAL frame');
            Atomics.store(gate, 0, cut);
            Atomics.notify(gate, 0);
            self.close();
            throw new WebAssembly.RuntimeError('interrupted WAL write');
        };
    }
    return dispatch(event);
};
""")
        assets = args.wwwroot
        if not assets:
            outputs = module.parents[2].glob("obj/sqlite-opfs-*/worker-*/podish-silk-db.wasm")
            latest = max(outputs, key=lambda path: path.stat().st_mtime, default=None)
            if not latest:
                parser.error("Build Podish.Browser first or supply --wwwroot")
            assets = latest.parent
        for name in ("podish-silk-db.mjs", "podish-silk-db.wasm"):
            shutil.copyfile(assets / name, root / name)
        (root / "index.html").write_text("<!doctype html>", encoding="utf8")
        (root / "test-worker.mjs").write_text("""
import {openDataVolume, closeDataVolume, dataVolumeImports} from './podish-data-volume.mjs';
import {PAYLOAD_COMPLETION_BYTES, PayloadState} from './podish-opfs-payload-protocol.mjs';
import {attachInterruptController, IRQ_HTTP_RPC} from './interrupt-controller.mjs';
const memory = new WebAssembly.Memory({initial: 2, maximum: 24, shared: true});
const sharedHostControl = {buffer: memory.buffer, byteOffset: 64, byteLength: 20};
const irq = attachInterruptController(sharedHostControl);
const largeOffset = memory.buffer.byteLength + 16;
const largeLength = 1024 * 1024 + 19;
const io = dataVolumeImports(() => new Uint8Array(memory.buffer));
const WorkerType = Worker;
let rejectNextRead = false;
let timeoutState = null;
let completionState;
let holdQueued = false, holdApply = false;
let walGate;
const deferred = [];
let held, firstHeld;
const read = (id, name, offset, length) => io.payloadBegin(token, id, 'readQueued', name, offset, 0, length);
const begin = (id, op, offset = 0, ptr = 0, length = 0) =>
    io.payloadBegin(token, id, op, '700', offset, ptr, length);
const complete = (id, expected) => {
    for (;;) {
        const rc = io.payloadPoll(token, id, 0, 0);
        if (rc === expected) return;
        if (rc !== -11 || !irq.waitSync(IRQ_HTTP_RPC, 5000))
            throw Error('Unexpected result for ticket ' + id + ': ' + rc + ', expected ' + expected);
    }
};
globalThis.Worker = class extends WorkerType {
    postMessage(message, transfer) {
        if (message.op === 'apply') {
            if (walGate) message.walGate = walGate;
            if (message.input.buffer instanceof SharedArrayBuffer || transfer[0] !== message.input.buffer)
                throw Error('metadata retained guest memory');
            if (holdApply) {
                deferred.push(() => super.postMessage(message, transfer));
                return;
            }
        }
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
        if (message.op.endsWith('Queued')) {
            if (message.mailbox.byteLength !== PAYLOAD_COMPLETION_BYTES + message.length ||
                message.mailbox === memory.buffer || 'backing' in message || 'byteOffset' in message)
                throw Error('Queued request retained a Wasm span');
            if (holdQueued) {
                held = new Int32Array(message.mailbox, 0, 1);
                firstHeld ??= held;
                return;
            }
        }
        super.postMessage(message, transfer);
    }
};
const payloadByte = i => (i * 29 + (i >>> 9)) & 255;
let token;
onmessage = async ({data}) => {
    try {
        const heap = new Uint8Array(memory.buffer);
        if (data === 'open') token = await openDataVolume('smoke', true, sharedHostControl);
        if (data === 'write') {
            heap.set([1, 2, 3, 4, 5], 4);
            if (io.payloadOpen(token, '42', 4) !== 0) throw Error('open failed');
            if (io.payloadWrite(token, '42', 8190, 4, 5) !== 5) throw Error('write failed');
            if (io.payloadFlush(token, '42') !== 0) throw Error('flush failed');
            const path = `/podish-opfs/${token}/metadata.sqlite3`;
            const db = io.dbOpen(path, 1);
            // Rust wire mutation SetXAttr(1, "k", value), with a reply larger
            // than one synchronous mailbox window. No SQL is sent over RPC.
            const size = 96037;
            heap.fill(0, 128, 146);
            heap[128] = 13;
            heap[129] = heap[137] = 1;
            heap[141] = 107;
            new DataView(heap.buffer).setUint32(142, size, true);
            for (let i = 0; i < size; ++i) heap[146 + i] = payloadByte(i);
            irq.consume();
            const ticket = io.dbBegin(db, 128, size + 18);
            heap.fill(32, 146, 146 + size);
            if (ticket <= 0 || !irq.waitSync(IRQ_HTTP_RPC, 5000) || io.dbPoll(db, ticket) !== 0 ||
                io.dbPoll(db, ticket) !== -5) throw Error('metadata completion IRQ or ticket lifetime');
            holdApply = true;
            const tickets = Array.from({length: 32}, () => io.dbBegin(db, 128, size + 18));
            if (!tickets.every(id => id > 0 && io.dbPoll(db, id) === 1) ||
                io.dbBegin(db, 128, size + 18) !== -11) throw Error('metadata queue bounds');
            for (const id of tickets) io.dbCancel(db, id);
            if (io.dbBegin(db, 128, 18) !== -11 || io.dbPoll(db, tickets[0]) !== -4)
                throw Error('premature metadata retirement');
            holdApply = false;
            for (const submit of deferred) submit();
            const value = io.dbCall(db, 12, 1n, 141, 1);
            if (value.length !== 12 + size || value[0] !== 1 ||
                !value.subarray(12).every((byte, i) => byte === payloadByte(i)))
                throw Error('metadata cancellation, chunking or input copy failed');
            const invalid = io.dbBegin(db, 128, 1);
            const exists = io.dbCall(db, 2, 1n, 0, 0);
            if (invalid <= 0 || io.dbPoll(db, invalid) !== -5 || new DataView(exists.buffer).getBigInt64(4,true) !== 1n)
                throw Error('metadata error or FIFO barrier failed');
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
            // Change "k" and insert "q" in a single transaction. Interrupt
            // after the WAL contains both a full and an incomplete frame.
            heap.fill(0xaa, 146, 146 + size);
            heap.set([13, 1, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 113, 1, 0, 0, 0, 88], 146 + size);
            walGate = new Int32Array(new SharedArrayBuffer(4));
            const interrupted = io.dbBegin(db, 128, size + 18 + 19);
            Atomics.wait(walGate, 0, 0, 5000);
            if (interrupted <= 0 || Atomics.load(walGate, 0) <= 0 || ![1, -5].includes(io.dbPoll(db, interrupted)))
                throw Error('failed to interrupt a pending transaction inside WAL write');
        }
        if (data === 'read') {
            heap.fill(9);
            if (io.payloadLength(token, '42') !== 8195) throw Error('incorrect length');
            if (io.payloadRead(token, '42', 8188, 3, 7) !== 7) throw Error('read failed');
            if (heap.slice(3,10).join(',') !== '0,0,1,2,3,4,5') throw Error('wrong bytes');
            const path = `/podish-opfs/${token}/metadata.sqlite3`;
            const db = io.dbOpen(path, 0);
            heap[141] = 107;
            const value = io.dbCall(db, 12, 1n, 141, 1);
            if (value.length !== 12 + 96037 || value[0] !== 1 ||
                !value.subarray(12).every((byte, i) => byte === payloadByte(i)))
                throw Error('WAL recovery lost committed metadata or exposed an incomplete update');
            heap[141] = 113;
            if (io.dbCall(db, 12, 1n, 141, 1)[0] !== 0)
                throw Error('WAL recovery exposed an incomplete insert');
            io.dbClose(db);
            if (io.dbBegin(db, 128, 1) !== -5) throw Error('closed session accepted mutation');
            io.dbClose(io.dbOpen(path, 0));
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
        if (data === 'mutations') {
            irq.consume();
            if (begin(1, 'openQueued', 1) !== 0 || begin(2, 'openQueued', 1) !== 0)
                throw Error('queued exclusive open failed');
            complete(2, -17);
            complete(1, 0);
            if (begin(3, 'writeQueued', 0, 0, 65537) !== -5 ||
                begin(3, 'writeQueued', 0, heap.length - 1, 2) !== -5 ||
                begin(3, 'truncateQueued', -1) !== -5 || begin(3, 'openQueued', 7) !== -5 ||
                begin(3, 'flushQueued', 1) !== -5 || begin(3, 'closeQueued', 0, 0, 1) !== -5)
                throw Error('invalid queued mutation accepted');
            heap.fill(37, 128, 128 + 65536);
            if (begin(3, 'writeQueued', 1, 128, 65536) !== 0 ||
                read(4, '700', 1, 1) !== -11) throw Error('byte limit failed');
            heap.fill(0, 128, 128 + 65536);
            memory.grow(1);
            if (begin(4, 'truncateQueued', 5) !== 0 || begin(5, 'flushQueued') !== 0 ||
                begin(6, 'closeQueued') !== 0) throw Error('queued truncate/flush/close failed');
            complete(6, 0);
            complete(5, 0);
            complete(4, 0);
            complete(3, 65536);
            if (io.payloadPoll(token, 3, 0, 0) !== -5 || io.payloadLength(token, '700') !== 5 ||
                io.payloadRead(token, '700', 0, 128, 5) !== 5 ||
                heap.slice(128, 133).join(',') !== '0,37,37,37,37')
                throw Error('queued write did not preserve submission bytes or order');
            if (begin(7, 'removeQueued') !== 0 || begin(8, 'openQueued', 3) !== 0)
                throw Error('queued remove failed');
            complete(8, -2);
            complete(7, 0);
            // The owner can go away after dispatch. Even when Cancel drops
            // the mailbox, closeAll must run behind accepted mutations.
            if (begin(9, 'openQueued', 1) !== 0 || begin(10, 'writeQueued', 0, 129, 4) !== 0)
                throw Error('detached write not accepted');
            io.payloadCancel(token, 9);
            io.payloadCancel(token, 10);
            // RemoveXAttr(1, "k") must drain before the emulator drops its
            // lease, even when neither the ticket nor database is closed.
            const db = io.dbOpen(`/podish-opfs/${token}/metadata.sqlite3`, 0);
            heap.set([14, 1, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 107], 128);
            const pending = io.dbBegin(db, 128, 14);
            if (pending <= 0) throw Error('metadata removal not accepted');
            closeDataVolume(token);
            token = await openDataVolume('smoke', false, sharedHostControl);
            const reopened = io.dbOpen(`/podish-opfs/${token}/metadata.sqlite3`, 0);
            if (io.dbPoll(db, pending) !== -5 || io.dbCall(reopened, 12, 1n, 141, 1)[0] !== 0)
                throw Error('volume close retained stale session or lost metadata mutation');
            io.dbClose(reopened);
            if (io.payloadRead(token, '700', 0, 256, 4) !== 4 ||
                heap.slice(256, 260).join(',') !== '37,37,37,37')
                throw Error('volume close lost an accepted write');
        }
        if (data === 'queued') {
            irq.consume();
            if (read(1, '42', 8192, 5) !== 0) throw Error('submission failed');
            memory.grow(1);
            if (!irq.waitSync(IRQ_HTTP_RPC, 5000)) throw Error('no read completion IRQ');
            const dest = new Uint8Array(memory.buffer, heap.byteLength, 5);
            dest.fill(9);
            if (io.payloadPoll(token, 1, heap.byteLength, 5) !== 3 || dest.join(',') !== '3,4,5,9,9' ||
                io.payloadPoll(token, 1, heap.byteLength, 5) !== -5) throw Error('short read across growth');
            if (read(1, '42', 8195, 1) !== 0 ||
                read(2, '99', 0, 1) !== 0 ||
                read(3, '159', 0, 5) !== 0 ||
                io.payloadDelete(token, '159') !== 0) throw Error('ordered submission failed');
            // Delete must run after the cold open and read, even across awaits.
            if (io.payloadPoll(token, 3, 20, 5) !== 5 || heap.slice(20,25).join(',') !== '1,2,3,4,5' ||
                io.payloadPoll(token, 2, 20, 1) !== -2 ||
                io.payloadPoll(token, 1, 20, 1) !== 0) throw Error('queued completion ordering');
            if (read(1, '42', 0, 4097) !== -5 ||
                read(1, '../42', 0, 4) !== -5) throw Error('invalid submission');
            holdQueued = true;
            for (let id = 1; id <= 16; id++)
                if (read(id, '42', 0, 4096) !== 0) throw Error('queue filled early');
            if (read(17, '42', 0, 1) !== -11 ||
                read(16, '42', 0, 1) !== -5 ||
                io.payloadPoll(token, 16, 0, 4096) !== -11) throw Error('queued bounds or pending state');
            Atomics.store(held, 0, PayloadState.Active);
            io.payloadCancel(token, 16);
            if (Atomics.load(held, 0) !== PayloadState.Cancelled ||
                io.payloadPoll(token, 16, 0, 4096) !== -5) throw Error('active cancel failed');
            holdQueued = false;
            if (read(17, '42', 0, 1) !== -11) throw Error('canceled worker released capacity early');
            Atomics.store(held, 0, PayloadState.Retired); // simulate worker acknowledgement
            if (read(16, '42', 8190, 5) !== 0) throw Error('id reuse failed');
            Atomics.store(held, 0, PayloadState.Complete); // stale completion on retired storage
            if (io.payloadFlush(token, '42') !== 0 || io.payloadPoll(token, 16, 20, 5) !== 5)
                throw Error('stale completion observed');
            const now = performance.now.bind(performance);
            Object.defineProperty(performance, 'now', {configurable: true, value: () => now() + 31000});
            try {
                if (io.payloadPoll(token, 1, 0, 4096) !== -5) throw Error('queued read did not time out');
            } finally { delete performance.now; }
            holdQueued = true;
            Atomics.store(firstHeld, 0, PayloadState.Retired);
            if (read(1, '42', 0, 5) !== 0) throw Error('timeout retained slot');
        }
        if (data === 'close') {
            closeDataVolume(token);
            if (held && (Atomics.load(held, 0) !== PayloadState.Cancelled ||
                io.payloadPoll(token, 1, 0, 5) !== -5)) throw Error('volume close retained queued reads');
        }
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
                    // Drop the emulator without a graceful volume shutdown.
                    a.terminate();
                    let result;
                    for (let i=0; i<30; ++i) {
                        result = await cmd(b,'open');
                        if (result.ok) break;
                        await new Promise(r => setTimeout(r, 50));
                    }
                    require(result);
                    require(await cmd(b,'read'));
                    require(await cmd(b,'mutations'));
                    require(await cmd(b,'queued'));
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
                    return 'PASS: interrupted WAL recovery, SilkFS worker transactions, chunked replies, OPFS lease, direct and queued reads and mutations across growth, IRQ, ordering, cancellation and timeouts';
                }""")
                print(result)
                browser.close()
        finally:
            server.shutdown()
            server.server_close()
            thread.join()


if __name__ == "__main__":
    main()
