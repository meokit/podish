// Synchronous operations and queued requests share one ordered OPFS handle pool.
import {attachInterruptController, IRQ_HTTP_RPC} from './interrupt-controller.mjs';
import {PAYLOAD_COMPLETION_BYTES, validPayloadRequest, PAYLOAD_RESULT_OFFSET, PAYLOAD_TIME_OFFSET, payloadMicros, PayloadState} from './podish-opfs-payload-protocol.mjs';

const maxHandles = 48;
const handles = new Map();
let directory, control, irq;

function errno(error) {
    if (error?.name === 'NotFoundError') return -2;
    if (error?.name === 'QuotaExceededError') return -28;
    return -5;
}

async function getHandle(name, create = false) {
    let access = handles.get(name);
    if (access) {
        handles.delete(name);
        handles.set(name, access);
        return access;
    }
    if (handles.size >= maxHandles) {
        const oldest = handles.keys().next().value;
        closeHandle(oldest);
    }
    const file = await directory.getFileHandle(name, {create});
    access = await file.createSyncAccessHandle();
    handles.set(name, access);
    return access;
}

function closeHandle(name) {
    const access = handles.get(name);
    if (!access) return;
    handles.delete(name);
    try { access.flush(); }
    finally { access.close(); }
}

async function exists(name) {
    if (handles.has(name)) return true;
    try { await directory.getFileHandle(name); return true; }
    catch (error) { if (error.name === 'NotFoundError') return false; throw error; }
}

async function operation({op, name, offset, length, mode, backing, byteOffset}, state) {
    if (op === 'closeAll') {
        let rc = 0;
        for (const key of [...handles.keys()]) {
            try { closeHandle(key); } catch (error) { rc = errno(error); }
        }
        return rc;
    }
    if (!/^[0-9]+\.bin$/.test(name)) return -5;
    if (op === 'readQueued' || op === 'writeQueued') {
        backing = state.buffer;
        byteOffset = PAYLOAD_COMPLETION_BYTES;
    }
    if (op === 'openQueued') mode = offset;
    if (op.endsWith('Queued')) op = op.slice(0, -'Queued'.length);
    if (op === 'exists') return Number(await exists(name));
    if (op === 'close') {
        closeHandle(name);
        return 0;
    }
    if (op === 'delete' || op === 'remove') {
        closeHandle(name);
        if (await exists(name)) await directory.removeEntry(name);
        return 0;
    }
    if (op === 'open') {
        if (mode === 1 && await exists(name)) return -17;
        const access = await getHandle(name, mode === 1 || mode === 2 || mode === 4 || mode === 6);
        if (mode === 2 || mode === 5) access.truncate(0);
        return 0;
    }
    if (op === 'read' || op === 'write') {
        if (!(backing instanceof SharedArrayBuffer) || !Number.isSafeInteger(byteOffset) ||
            !Number.isSafeInteger(length) || byteOffset < 0 || length <= 0 ||
            byteOffset > backing.byteLength - length || !Number.isSafeInteger(offset) ||
            offset < 0 || offset > Number.MAX_SAFE_INTEGER - length) return -5;
        const access = await getHandle(name);
        // Claim after handle acquisition. Only synchronous transfers touch
        // pinned Wasm bytes. Queued transfers access only their own mailbox.
        if (Atomics.compareExchange(state, 0, PayloadState.Pending, PayloadState.Active) !== PayloadState.Pending)
            return -5;
        const bytes = new Uint8Array(backing, byteOffset, length);
        return access[op](bytes, {at: offset});
    }
    const access = await getHandle(name);
    switch (op) {
        case 'size': return access.getSize();
        case 'truncate': access.truncate(offset); return 0;
        case 'flush': access.flush(); return 0;
        default: return -5;
    }
}

async function dispatch(data) {
    if (data.op === 'init') {
        try {
            if (typeof data.volumeId !== 'string' || !/^[a-zA-Z0-9_-]{1,80}$/.test(data.volumeId))
                throw new Error('Invalid data volume ID');
            if (control || !(data.mailbox instanceof SharedArrayBuffer) || data.mailbox.byteLength !== PAYLOAD_COMPLETION_BYTES)
                throw new Error('Invalid OPFS completion mailbox');
            if (data.sharedHostControl) irq = attachInterruptController(data.sharedHostControl);
            const storage = await navigator.storage.getDirectory();
            const parent = await storage.getDirectoryHandle('podish-data-volumes-v1');
            const volume = await parent.getDirectoryHandle(data.volumeId);
            directory = await volume.getDirectoryHandle('live');
            control = new Int32Array(data.mailbox, 0, 1);
            self.postMessage({ready: true});
        } catch (error) {
            self.postMessage({ready: false, error: String(error)});
        }
        return;
    }
    if (!control) return;
    const queued = data.op?.endsWith('Queued');
    if (!queued && data.mailbox) return;
    if (queued && (!(data.mailbox instanceof SharedArrayBuffer) ||
        !validPayloadRequest(data.op, data.offset, data.length) ||
        data.mailbox.byteLength !== PAYLOAD_COMPLETION_BYTES + data.length)) return;
    const state = queued ? new Int32Array(data.mailbox, 0, 1) : control;
    if (Atomics.load(state, 0) !== PayloadState.Pending) {
        if (queued) retireCancelled(state);
        return;
    }
    const result = new Float64Array(state.buffer, PAYLOAD_RESULT_OFFSET, 1);
    try { result[0] = await operation(data, state); }
    catch (error) { result[0] = errno(error); }
    if (queued) new Uint32Array(state.buffer, PAYLOAD_TIME_OFFSET, 1)[0] = payloadMicros();
    const current = Atomics.load(state, 0);
    if ((current === PayloadState.Pending || current === PayloadState.Active) &&
        Atomics.compareExchange(state, 0, current, PayloadState.Complete) === current) {
        if (queued) irq?.signal(IRQ_HTTP_RPC);
        else Atomics.notify(state, 0);
    } else if (queued) retireCancelled(state);
}

function retireCancelled(state) {
    if (Atomics.compareExchange(state, 0, PayloadState.Cancelled, PayloadState.Retired) === PayloadState.Cancelled)
        irq?.signal(IRQ_HTTP_RPC);
}

// An await in getHandle/delete yields to the next message. Keep later calls
// (including closeAll) behind it even when the owner no longer waits.
let tail = Promise.resolve();
self.onmessage = ({data}) => {
    tail = tail.then(() => dispatch(data));
};
