import {waitForSharedStatus} from './interrupt-controller.mjs';
import {PAYLOAD_COMPLETION_BYTES, PAYLOAD_QUEUE_BYTES, PAYLOAD_QUEUE_LIMIT, validPayloadRequest, PAYLOAD_RESULT_OFFSET, PAYLOAD_TIME_OFFSET, payloadMicros, PayloadState} from './podish-opfs-payload-protocol.mjs';

// Only the dedicated emulator worker opens an exclusive volume lease. SQLite
// metadata handles live here; a child worker manages the asynchronous acquisition
// and bounded LRU of external payload handles. No guest path reaches OPFS directly.
const volumes = new Map();
const staging = new Map();
let nextToken = 1;
const EIO = -5;
const EAGAIN = -11;
const ENOSPC = -28;
const metadataNames = ['metadata.sqlite3', 'metadata.sqlite3-wal', 'metadata.sqlite3-shm', 'metadata.sqlite3-journal'];
const payloadTimeoutMs = 30000;
function errno(error) {
    if (error?.name === 'NotFoundError') return -2;
    return error?.name === 'QuotaExceededError' ? ENOSPC : EIO;
}

async function openPayloadPool(volumeId, sharedHostControl) {
    const mailbox = new SharedArrayBuffer(PAYLOAD_COMPLETION_BYTES);
    const worker = new Worker(new URL('./podish-opfs-payload-worker.mjs', import.meta.url), {type: 'module'});
    try {
        await new Promise((resolve, reject) => {
            worker.onmessage = ({data}) => {
                if (data?.ready) resolve();
                else reject(new Error(data?.error ?? 'OPFS payload worker failed to open the volume'));
            };
            worker.onerror = reject;
            // WebKit rejects cloning the directory handle to a nested worker.
            worker.postMessage({op: 'init', volumeId, mailbox, sharedHostControl});
        });
    } catch (error) { worker.terminate(); throw error; }
    return {worker, requests: new Map(), draining: new Set(), state: new Int32Array(mailbox, 0, 1),
        result: new Float64Array(mailbox, PAYLOAD_RESULT_OFFSET, 1), poisoned: false};
}

function cancelRequest(pool, id) {
    const request = pool?.requests.get(id);
    if (!request) return;
    const {state, read} = request;
    // Only reads can be withdrawn. An accepted mutation owns its input and
    // runs in worker order even if the caller or the volume is closing.
    const status = read ? Atomics.exchange(state, 0, PayloadState.Cancelled) : Atomics.load(state, 0);
    if (status !== PayloadState.Complete) pool.draining.add(state);
    pool.requests.delete(id);
}

function cancelRequests(pool) {
    for (const id of pool.requests.keys()) cancelRequest(pool, id);
}

function hasCapacity(pool, length) {
    // A cancelled read keeps its mailbox until the worker acknowledges it.
    // Completed but unpolled tickets are also charged to both budgets.
    for (const state of pool.draining) {
        const status = Atomics.load(state, 0);
        if (status === PayloadState.Retired || status === PayloadState.Complete) pool.draining.delete(state);
        else length += state.buffer.byteLength - PAYLOAD_COMPLETION_BYTES;
    }
    if (pool.requests.size + pool.draining.size >= PAYLOAD_QUEUE_LIMIT) return false;
    for (const request of pool.requests.values()) length += request.length;
    return length <= PAYLOAD_QUEUE_BYTES;
}

function payloadCall(pool, message) {
    if (pool.poisoned) return EIO;
    const {state} = pool;
    const deadline = performance.now() + payloadTimeoutMs;
    const remaining = () => Math.max(0, deadline - performance.now());
    Atomics.store(state, 0, PayloadState.Pending);
    pool.worker.postMessage(message);
    let status = waitForSharedStatus(state, 0, PayloadState.Pending, remaining());
    if (status === PayloadState.Pending) {
        status = Atomics.compareExchange(state, 0, PayloadState.Pending, PayloadState.Cancelled);
    }
    if (status === PayloadState.Pending) {
        pool.poisoned = true;
        cancelRequests(pool);
        pool.worker.terminate();
        return EIO;
    }
    if (status === PayloadState.Active) {
        status = waitForSharedStatus(state, 0, PayloadState.Active, remaining());
        if (status === PayloadState.Active) {
            // The synchronous managed import still pins the caller's memory.
            // The page may discard this runtime, but this frame must stay
            // parked while the child could still access that memory.
            try {
                self.postMessage({type: 'worker-fatal', error: 'OPFS payload I/O timed out with an active Wasm buffer.'});
            } finally {
                for (;;) Atomics.wait(state, 0, Atomics.load(state, 0));
            }
        }
    }
    return status === PayloadState.Complete ? pool.result[0] : EIO;
}

export async function openDataVolume(id, create = true, sharedHostControl = null) {
    if (typeof id !== 'string' || !/^[a-zA-Z0-9_-]{1,80}$/.test(id))
        throw new Error('Invalid data volume ID');
    if (!navigator.storage?.getDirectory)
        throw new Error('OPFS persistent data storage is unavailable');
    const storage = await navigator.storage.getDirectory();
    const parent = await storage.getDirectoryHandle('podish-data-volumes-v1', {create});
    // Never silently replace a volume in the removed flat-file layout.
    let oldFile = false;
    try { await parent.getFileHandle(id + '.volume'); oldFile = true; }
    catch (error) { if (error.name !== 'NotFoundError') throw error; }
    if (oldFile) throw new Error('Unsupported old data volume layout; choose a new volume ID.');
    const directory = await parent.getDirectoryHandle(id, {create});
    const lock = await directory.getFileHandle('lease.lock', {create: true});
    const lease = await lock.createSyncAccessHandle();
    const metadata = new Map();
    let pool;
    try {
        for (const name of metadataNames) {
            const file = await directory.getFileHandle(name, {create: create || name !== metadataNames[0]});
            const access = await file.createSyncAccessHandle();
            metadata.set(name, {access, exists: name === metadataNames[0] || access.getSize() > 0, opened: false});
            if (!create && name === metadataNames[0] && access.getSize() === 0)
                throw new Error('Expected an initialized data volume.');
        }
        await directory.getDirectoryHandle('live', {create: true});
        pool = await openPayloadPool(id, sharedHostControl);
        const token = nextToken++;
        volumes.set(token, {lease, metadata, pool});
        return token;
    } catch (error) {
        if (pool) pool.worker.terminate();
        for (const {access} of metadata.values()) access.close();
        lease.close();
        throw error;
    }
}

// Reset only the selected volume, using the same exclusive sync-access lease
// as a boot or export. Keep the lease file/directory in place: deleting the
// lock itself could allow a competing tab to acquire a different lock.
export async function resetDataVolume(id) {
    if (typeof id !== 'string' || !/^[a-zA-Z0-9_-]{1,80}$/.test(id))
        throw new Error('Invalid data volume ID');
    if (!navigator.storage?.getDirectory)
        throw new Error('OPFS persistent data storage is unavailable');
    const root = await navigator.storage.getDirectory();
    let parent, directory;
    try { parent = await root.getDirectoryHandle('podish-data-volumes-v1'); }
    catch (error) { if (error.name === 'NotFoundError') return; throw error; }
    // The retired flat-file format has no compatible directory lease. Do not
    // report a successful reset while that data is still present.
    try {
        await parent.getFileHandle(id + '.volume');
        throw new Error('Unsupported old data volume layout; choose a new volume ID.');
    } catch (error) { if (error.name !== 'NotFoundError') throw error; }
    try { directory = await parent.getDirectoryHandle(id); }
    catch (error) { if (error.name === 'NotFoundError') return; throw error; }
    const lock = await directory.getFileHandle('lease.lock', {create: true});
    let lease;
    try { lease = await lock.createSyncAccessHandle(); }
    catch { throw new Error('Data is in use by another session. Close it before resetting.'); }
    try {
        const entries = [];
        for await (const name of directory.keys()) if (name !== 'lease.lock') entries.push(name);
        for (const name of entries) await directory.removeEntry(name, {recursive: true});
    } finally {
        lease.close();
    }
}

export async function openStagingFileHandle(file) {
    const access = await file.createSyncAccessHandle();
    const token = nextToken++;
    staging.set(token, access);
    return token;
}

export function flushStagingFile(token) {
    const access = staging.get(token);
    if (!access) throw new Error('Invalid staging token');
    access.flush();
}

// Backups and upload staging are separate ephemeral OPFS files.
export async function createVolumeExport(gzip) {
    const root = await navigator.storage.getDirectory();
    const directory = await root.getDirectoryHandle('podish-data-exports-v1', {create: true});
    const name = crypto.randomUUID() + (gzip ? '.tar.gz' : '.tar');
    try {
        const file = await directory.getFileHandle(name, {create: true});
        return {name, token: await openStagingFileHandle(file)};
    } catch (error) {
        await directory.removeEntry(name).catch(() => {});
        throw error;
    }
}

export async function discardVolumeExport(name) {
    const root = await navigator.storage.getDirectory();
    const directory = await root.getDirectoryHandle('podish-data-exports-v1');
    await directory.removeEntry(name);
}

export async function openVolumeUpload(name) {
    if (typeof name !== 'string' || !/^[0-9a-f-]{36}$/.test(name))
        throw new Error('Invalid upload staging token');
    const root = await navigator.storage.getDirectory();
    const directory = await root.getDirectoryHandle('podish-data-uploads-v1');
    return openStagingFileHandle(await directory.getFileHandle(name));
}

export function closeDataVolume(token) {
    const access = staging.get(token);
    if (access) {
        staging.delete(token);
        access.close();
        return;
    }
    const volume = volumes.get(token);
    if (!volume) return;
    volumes.delete(token);
    cancelRequests(volume.pool);
    let failure;
    try {
        if (payloadCall(volume.pool, {op: 'closeAll'}) < 0)
            throw new Error('Failed to close OPFS payload pool');
    } catch (error) { failure = error; }
    finally {
        volume.pool.worker.terminate();
        for (const {access} of volume.metadata.values()) {
            try { access.flush(); } catch (error) { failure ??= error; }
            try { access.close(); } catch (error) { failure ??= error; }
        }
        try { volume.lease.close(); } catch (error) { failure ??= error; }
    }
    if (failure) throw failure;
}

// SQLite uses pre-opened access handles. Logical sidecar deletion truncates
// the pre-opened file; xAccess reports it absent until the next xOpen(CREATE).
// This preserves SQLite's synchronous VFS contract without async JS on its stack.
export const sqliteIo = (() => {
    function operation(path, action) {
        const match = /^\/podish-opfs\/(\d+)\/(metadata\.sqlite3(?:-wal|-shm|-journal)?)$/.exec(path);
        const entry = match && volumes.get(Number(match[1]))?.metadata.get(match[2]);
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

export function dataVolumeImports(getHeap) {
    function operation(token, action) {
        const access = staging.get(token);
        if (!access) return EIO;
        try { return action(access); }
        catch (error) { return errno(error); }
    }
    function transferBuffer(pointer, length) {
        const heap = getHeap();
        const start = pointer >>> 0;
        if (!Number.isSafeInteger(length) || length < 0 || start + length > heap.length)
            throw new RangeError('Data volume I/O buffer outside Wasm memory');
        return heap.subarray(start, start + length);
    }
    function transfer(token, offset, ptr, length, method) {
        if (!Number.isSafeInteger(offset) || offset < 0) return EIO;
        return operation(token, access => access[method](transferBuffer(ptr, length), {at: offset}));
    }
    function payload(token, ino, op, extra = {}) {
        const volume = volumes.get(token);
        if (!volume || typeof ino !== 'string' || !/^[0-9]+$/.test(ino)) return EIO;
        try { return payloadCall(volume.pool, {op, name: ino + '.bin', ...extra}); }
        catch (error) { return errno(error); }
    }
    function payloadTransfer(token, ino, offset, ptr, length, op) {
        if (!Number.isSafeInteger(offset) || offset < 0 || !Number.isSafeInteger(length) || length < 0 ||
            offset > Number.MAX_SAFE_INTEGER - length) return EIO;
        if (!length) return 0;
        try {
            const bytes = transferBuffer(ptr, length);
            if (!(bytes.buffer instanceof SharedArrayBuffer)) return EIO;
            return payload(token, ino, op, {offset, length, backing: bytes.buffer, byteOffset: bytes.byteOffset});
        } catch (error) { return errno(error); }
    }
    function payloadBegin(token, id, op, ino, offset, ptr, length) {
        const pool = volumes.get(token)?.pool;
        if (!pool || pool.poisoned || !Number.isInteger(id) || id <= 0 || pool.requests.has(id) ||
            typeof ino !== 'string' || !/^[0-9]+$/.test(ino) || !validPayloadRequest(op, offset, length)) return EIO;
        if (!hasCapacity(pool, length)) return EAGAIN;
        try {
            // Each submission owns fresh storage. Never post a Wasm view.
            const mailbox = new SharedArrayBuffer(PAYLOAD_COMPLETION_BYTES + length);
            if (op === 'writeQueued')
                new Uint8Array(mailbox, PAYLOAD_COMPLETION_BYTES, length).set(transferBuffer(ptr, length));
            const state = new Int32Array(mailbox, 0, 1);
            const read = op === 'readQueued';
            pool.requests.set(id, {state, read, length, deadline: performance.now() + payloadTimeoutMs});
            pool.worker.postMessage({op, name: ino + '.bin', offset, length, mailbox});
            return 0;
        } catch (error) {
            pool.requests.delete(id); // postMessage failed, no worker owns this buffer
            return errno(error);
        }
    }
    function payloadPoll(token, id, ptr, length, latencyPtr = 0) {
        const pool = volumes.get(token)?.pool;
        const request = pool?.requests.get(id);
        if (!request) return EIO;
        if (length !== (request.read ? request.length : 0)) {
            cancelRequest(pool, id);
            return EIO;
        }
        if (Atomics.load(request.state, 0) !== PayloadState.Complete) {
            // A timed-out writer detaches in Rust. Its barrier stays live
            // until a later poll sees the actual completion.
            if (!request.read || performance.now() < request.deadline) return EAGAIN;
            cancelRequest(pool, id);
            return EIO;
        }
        pool.requests.delete(id);
        const mailbox = request.state.buffer;
        if (latencyPtr) {
            const completed = new Uint32Array(mailbox, PAYLOAD_TIME_OFFSET, 1)[0];
            new Uint32Array(getHeap().buffer, latencyPtr >>> 0, 1)[0] = (payloadMicros() - completed) >>> 0;
        }
        const result = new Float64Array(mailbox, PAYLOAD_RESULT_OFFSET, 1)[0];
        if (!Number.isInteger(result) || result > request.length || result === EAGAIN) return EIO;
        if (!request.read || result <= 0) return result;
        try {
            transferBuffer(ptr, result).set(new Uint8Array(mailbox, PAYLOAD_COMPLETION_BYTES, result));
            return result;
        } catch (error) { return errno(error); }
    }
    return {
        dataVolumeLength: token => operation(token, access => access.getSize()),
        dataVolumeRead: (token, offset, pointer, length) => transfer(token, offset, pointer, length, 'read'),
        dataVolumeWrite: (token, offset, pointer, length) => transfer(token, offset, pointer, length, 'write'),
        dataVolumeFlush: token => operation(token, access => { access.flush(); return 0; }),
        dataVolumeClose: closeDataVolume,
        payloadOpen: (token, ino, mode) => payload(token, ino, 'open', {mode}),
        payloadExists: (token, ino) => payload(token, ino, 'exists'),
        payloadDelete: (token, ino) => payload(token, ino, 'delete'),
        payloadLength: (token, ino) => payload(token, ino, 'size'),
        payloadTruncate: (token, ino, offset) => payload(token, ino, 'truncate', {offset}),
        payloadFlush: (token, ino) => payload(token, ino, 'flush'),
        payloadRead: (token, ino, offset, pointer, length) => payloadTransfer(token, ino, offset, pointer, length, 'read'),
        payloadBegin,
        payloadPoll,
        payloadCancel: (token, id) => cancelRequest(volumes.get(token)?.pool, id),
        payloadWrite: (token, ino, offset, pointer, length) => payloadTransfer(token, ino, offset, pointer, length, 'write'),
    };
}
