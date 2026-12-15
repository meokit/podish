import {waitForSharedStatus} from './interrupt-controller.mjs';

export const DbState = {Pending: 0, Active: 1, Cancelled: 2, More: 3, Complete: 4};
export const DB_TIMEOUT = 30000;
// Two mailbox words (phase and length), followed by the signed status,
// an i64 result and a reusable 64 KiB window onto a variable-length reply.
export const DB_HEADER = 20;
const QUEUE_LIMIT = 32;
const QUEUE_BYTES = 64 * 1024 * 1024;
const sessions = new Map();
let nextSession = 1;

export async function openMetadata(volumeId, token, create, sharedHostControl) {
    const mailbox = new SharedArrayBuffer(DB_HEADER + 65536);
    const worker = new Worker(new URL('./podish-silk-worker.mjs', import.meta.url), {type: 'module'});
    try {
        await new Promise((resolve, reject) => {
            worker.onmessage = ({data}) => data.ready ? resolve() : reject(new Error(data.error));
            worker.onerror = reject;
            worker.postMessage({op: 'initDb', volumeId, token, create, mailbox, sharedHostControl});
        });
    } catch (error) { worker.terminate(); throw error; }
    const state = new Int32Array(mailbox, 0, 2);
    const requests = new Map();
    let session = 0, ticket = 0, failed = false;

    function fail() {
        failed = true;
        worker.terminate();
    }
    worker.onerror = fail;

    // Sync queries, accepted mutations and shutdown all use the same worker
    // message queue. No Wasm span escapes submission, including on timeout.
    function sync(message) {
        if (failed) throw new Error('SilkFS metadata worker unavailable');
        Atomics.store(state, 0, DbState.Pending);
        worker.postMessage(message, message.input ? [message.input.buffer] : []);
        let result, offset = 0;
        try {
            for (;;) {
                const phase = waitForSharedStatus(state, 0, DbState.Pending, DB_TIMEOUT);
                if (phase !== DbState.More && phase !== DbState.Complete)
                    throw new Error('SilkFS metadata worker timed out');
                if (!result) {
                    result = new Uint8Array(12 + state[1]);
                    result.set(new Uint8Array(mailbox, 8, 12));
                }
                const count = Math.min(mailbox.byteLength - DB_HEADER, result.length - 12 - offset);
                result.set(new Uint8Array(mailbox, DB_HEADER, count), 12 + offset);
                if (phase === DbState.Complete) return result;
                offset += count;
                Atomics.store(state, 0, DbState.Pending);
                Atomics.notify(state, 0);
            }
        } catch (error) { fail(); throw error; }
    }

    function control(message) {
        const result = sync(message);
        if (new DataView(result.buffer).getInt32(0, true) < 0)
            throw new Error(new TextDecoder().decode(result.subarray(12)));
    }

    function close(op) {
        try { control({op}); }
        finally {
            sessions.delete(session);
            session = 0;
            requests.clear();
            if (op === 'shutdown') worker.terminate();
        }
    }

    const metadata = {
        open(initialize) {
            if (session) throw new Error('SilkFS metadata already open');
            control({op: 'openDb', initialize});
            session = nextSession++;
            sessions.set(session, metadata);
            return session;
        },
        close: () => close('closeDb'),
        shutdown: () => close('shutdown'),
        sync,
        begin(length, copy) {
            if (failed || !Number.isSafeInteger(length) || length < 0 || length > QUEUE_BYTES) return -5;
            let bytes = length;
            for (const [id, request] of requests) {
                if (request.detached && Atomics.load(request.state, 0) === DbState.Complete) requests.delete(id);
                else bytes += request.length;
            }
            if (requests.size >= QUEUE_LIMIT || bytes > QUEUE_BYTES) return -11;
            const input = copy();
            const completion = new Int32Array(new SharedArrayBuffer(8));
            do { ticket = ticket % 0x7fffffff + 1; } while (requests.has(ticket));
            worker.postMessage({op: 'apply', input, completion}, [input.buffer]);
            requests.set(ticket, {state: completion, length, start: performance.now(), detached: false});
            return ticket;
        },
        poll(id) {
            const request = requests.get(id);
            if (!request || failed) return -5;
            if (request.detached) return -4;
            if (Atomics.load(request.state, 0) !== DbState.Complete) {
                if (performance.now() - request.start < DB_TIMEOUT) return 1;
                fail();
                return -5;
            }
            requests.delete(id);
            return request.state[1];
        },
        cancel(id) {
            const request = requests.get(id);
            if (!request) return;
            // Claim and cancel race on one word. Keep detached inputs
            // charged until the child acknowledges or commits the operation.
            Atomics.compareExchange(request.state, 0, DbState.Pending, DbState.Cancelled);
            request.detached = true;
        },
    };
    return metadata;
}

export function metadataImports(volumes, transferBuffer) {
    return {
        dbOpen(path, initialize) {
            const match = /^\/podish-opfs\/(\d+)\/metadata\.sqlite3$/.exec(path);
            const volume = match && volumes.get(Number(match[1]));
            if (!volume) throw new Error('Invalid SilkFS metadata path');
            return volume.metadata.open(initialize);
        },
        dbCall(session, code, arg, ptr, length) {
            const input = new Uint8Array(transferBuffer(ptr, length));
            return sessions.get(session).sync({op: 'call', code, arg, input});
        },
        dbClose: session => sessions.get(session)?.close(),
        dbBegin(session, ptr, length) {
            try {
                return sessions.get(session)?.begin(length, () => new Uint8Array(transferBuffer(ptr, length))) ?? -5;
            } catch { return -5; }
        },
        dbPoll: (session, id) => sessions.get(session)?.poll(id) ?? -5,
        dbCancel: (session, id) => sessions.get(session)?.cancel(id),
    };
}
