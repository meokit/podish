import createDatabase from './podish-silk-db.mjs';
import {attachInterruptController, IRQ_HTTP_RPC, waitForSharedStatus} from './interrupt-controller.mjs';
import {DbState, DB_HEADER} from './podish-silk-protocol.mjs';

const EIO = -5;
const ENOSPC = -28;
const metadata = new Map();
let token, module, connection = 0, irq, state;
const metadataNames = ['metadata.sqlite3', 'metadata.sqlite3-wal', 'metadata.sqlite3-shm', 'metadata.sqlite3-journal'];
function errno(error) {
    if (error?.name === 'NotFoundError') return -2;
    return error?.name === 'QuotaExceededError' ? ENOSPC : EIO;
}

// SQLite uses pre-opened access handles. Logical sidecar deletion truncates
// the pre-opened file; xAccess reports it absent until the next xOpen(CREATE).
// This preserves SQLite's synchronous VFS contract without async JS on its stack.
globalThis.podishSqliteIo = (() => {
    function operation(path, action) {
        const match = /^\/podish-opfs\/(\d+)\/(metadata\.sqlite3(?:-wal|-shm|-journal)?)$/.exec(path);
        const entry = match && Number(match[1]) === token && metadata.get(match[2]);
        if (!entry) return EIO;
        try { return action(entry); } catch (error) { return errno(error); }
    }
    function access(path, action) {
        return operation(path, entry => entry.exists ? action(entry.access) : -2);
    }
    return {
        open: (path, create) => operation(path, entry => {
            if (entry.opened) return -16; // only one SQLite connection may own this file
            if (!entry.exists && !create) return -2;
            entry.exists = true;
            entry.opened = true;
            return 0;
        }),
        close: path => operation(path, entry => {
            try { entry.access.flush(); return 0; }
            finally { entry.opened = false; }
        }),
        exists: path => operation(path, entry => Number(entry.exists)),
        delete: path => operation(path, entry => {
            entry.access.truncate(0);
            entry.access.flush();
            entry.exists = false;
            return 0;
        }),
        read: (path, offset, buffer) => access(path, handle => handle.read(buffer, {at: offset})),
        write: (path, offset, buffer) => access(path, handle => handle.write(buffer, {at: offset})),
        size: path => access(path, handle => handle.getSize()),
        truncate: (path, size) => access(path, handle => { handle.truncate(size); return 0; }),
        flush: path => access(path, handle => { handle.flush(); return 0; }),
    };
})();

async function init(data) {
    token = data.token;
    state = new Int32Array(data.mailbox, 0, 2);
    try {
        if (data.sharedHostControl) irq = attachInterruptController(data.sharedHostControl);
        module = await createDatabase();
        const storage = await navigator.storage.getDirectory();
        const parent = await storage.getDirectoryHandle('podish-data-volumes-v1');
        const directory = await parent.getDirectoryHandle(data.volumeId);
        const {create} = data;
        for (const name of metadataNames) {
            const file = await directory.getFileHandle(name, {create: create || name !== metadataNames[0]});
            const access = await file.createSyncAccessHandle();
            metadata.set(name, {access, exists: name === metadataNames[0] || access.getSize() > 0, opened: false});
            if (!create && name === metadataNames[0] && access.getSize() === 0)
                throw new Error('Expected an initialized data volume.');
        }
        self.postMessage({ready: true});
    } catch (error) {
        try { shutdown(); } finally { self.postMessage({error: String(error)}); }
    }
}

function closeDatabase() {
    if (connection) module._fk_silk_db_close(connection);
    connection = 0;
}

function shutdown() {
    let failure;
    try { closeDatabase(); } catch (error) { failure = error; }
    for (const {access} of metadata.values()) {
        try { access.flush(); } catch (error) { failure ??= error; }
        try { access.close(); } catch (error) { failure ??= error; }
    }
    metadata.clear();
    if (failure) throw failure;
}

function reply(status, number = 0n, bytes = new Uint8Array()) {
    const view = new DataView(state.buffer);
    state[1] = bytes.length;
    view.setInt32(8, status, true);
    view.setBigInt64(12, number, true);
    const chunk = new Uint8Array(state.buffer, DB_HEADER);
    for (let offset = 0; ; offset += chunk.length) {
        chunk.set(bytes.subarray(offset, offset + chunk.length));
        const last = offset + chunk.length >= bytes.length;
        Atomics.store(state, 0, last ? DbState.Complete : DbState.More);
        Atomics.notify(state, 0);
        if (last) break;
        // Only the emulator may abandon a transfer (by terminating this
        // worker). Returning early would race the consumer of the window.
        waitForSharedStatus(state, 0, DbState.More);
    }
}

// The Rust Output on wasm32 is {i64 number, u32 ptr, u32 length}.
// Reload HEAPU8 after the call: the standalone module can grow its memory.
function invoke(data) {
    const opening = data.op === 'openDb';
    if (opening === Boolean(connection)) throw new Error('Invalid SilkFS session');
    const input = opening ? new TextEncoder().encode(`/podish-opfs/${token}/metadata.sqlite3`) : data.input;
    const vfs = opening ? new TextEncoder().encode('podish-opfs') : null;
    const out = module._malloc(16 + input.length + (vfs?.length ?? 0));
    if (!out) throw new Error('SilkFS metadata allocation failed');
    const ptr = out + 16;
    try {
        module.HEAPU8.set(input, ptr);
        let status;
        if (opening) {
            module.HEAPU8.set(vfs, ptr + input.length);
            connection = module._fk_silk_db_open(ptr, input.length, ptr + input.length, vfs.length, data.initialize, out);
            status = connection ? 0 : -1;
        } else {
            status = module._fk_silk_db_call(connection, data.code, data.arg, ptr, input.length, out);
        }
        const heap = module.HEAPU8;
        const view = new DataView(heap.buffer, heap.byteOffset + out, 16);
        const start = view.getUint32(8, true), length = view.getUint32(12, true);
        try {
            if (data.op !== 'apply')
                reply(status, view.getBigInt64(0, true), heap.subarray(start, start + length));
            return status;
        } finally {
            if (length) module._fk_silk_db_release(start, length);
        }
    } finally { module._free(out); }
}

function apply(data) {
    const {completion} = data;
    let result = -4;
    if (Atomics.compareExchange(completion, 0, DbState.Pending, DbState.Active) === DbState.Pending) {
        try { result = invoke({...data, code: 0, arg: 0n}) < 0 ? EIO : 0; }
        catch { result = EIO; }
    }
    completion[1] = result;
    Atomics.store(completion, 0, DbState.Complete);
    irq?.signal(IRQ_HTTP_RPC);
}

// The emulator waits for init before posting any work. All subsequent
// handlers run to completion, including transaction commit and sync flush.
self.onmessage = ({data}) => {
    if (data.op === 'initDb') return init(data);
    if (data.op === 'apply') return apply(data);
    try {
        if (data.op === 'openDb' || data.op === 'call') return invoke(data);
        if (data.op === 'closeDb') closeDatabase();
        else if (data.op === 'shutdown') shutdown();
        else throw new Error('Unknown metadata request');
        reply(0);
    } catch (error) { reply(-1, 0n, new TextEncoder().encode(String(error))); }
};
